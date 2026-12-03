-- The only tables the AI analyst's model can query. Created per connection in the temp schema by
-- AnalystConnection (receipts.db itself never changes) and read by the eval's Python scorer.
-- temp.merchant_map(raw, merchant) is filled from MerchantNames.Canonicalize before this runs.
-- Changing this file changes schema_version (keep prompts/schema.md in step).

-- One row per confirmed receipt that has a date. Money is in pesos.
CREATE TEMP VIEW v_receipts AS
SELECT
    r.Id                                AS receipt_id,
    r.Date                              AS receipt_date,
    COALESCE(m.merchant, r.Merchant)    AS merchant,
    r.Merchant                          AS merchant_as_printed,
    r.Category                          AS category,
    CAST(r.Total AS REAL)               AS total_php,
    CAST(r.VatAmount AS REAL)           AS vat_php,
    CAST(r.VatableSales AS REAL)        AS vatable_sales_php,
    CAST(r.VatExemptSales AS REAL)      AS vat_exempt_php,
    CAST(r.Discount AS REAL)            AS discount_php,
    CAST(r.ServiceCharge AS REAL)       AS service_charge_php
FROM main.Receipts AS r
LEFT JOIN temp.merchant_map AS m ON m.raw = r.Merchant
WHERE r.Status = 'Confirmed' AND r.Date IS NOT NULL;

-- One row per merchant (normalized name) in v_receipts.
CREATE TEMP VIEW v_merchants AS
SELECT
    v.merchant                          AS merchant,
    (SELECT c.category FROM v_receipts AS c
      WHERE c.merchant = v.merchant AND c.category IS NOT NULL
      GROUP BY c.category ORDER BY count(*) DESC, c.category LIMIT 1) AS category,
    count(*)                            AS receipt_count,
    min(v.receipt_date)                 AS first_date,
    max(v.receipt_date)                 AS last_date,
    round(sum(v.total_php), 2)          AS total_php
FROM v_receipts AS v
WHERE v.merchant IS NOT NULL
GROUP BY v.merchant;
