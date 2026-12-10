# Extraction bake-off results

2026-12-10 · model `qwen3-vl:8b-instruct` · 18 receipts

| Approach | merchant | date | total | vat_amount | vatable_sales | vat_exempt_sales | discount | service_charge | Core (date, merchant, total) | Median s | Slowest s | VAT-check flags |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| vision | 100% | 78% | 89% | 89% | 89% | 100% | 94% | 100% | 89% ✅ | 4.2 | 13.2 ✅ | 3 |

Targets from SCOPE.md: core accuracy ≥ 85%, under 30s per receipt.
VAT-check flags = results whose VAT breakdown doesn't add up (would be sent to review).

## Misses

| Approach | Receipt | Field | Got | Expected |
|---|---|---|---|---|
| vision | 20231209_LAZADA_Edifier | total | 3443.0 | 8443.0 |
| vision | 20240816_PETRONBASAKPARDOSERVICESTATION | date | 2024-08-06 | 2024-08-16 |
| vision | 20260703_JNTIULPGSTORE | date | 2025-03-26 | 2026-07-03 |
| vision | 20260801_SRMembershipShopping | date | 2024-08-26 | 2026-08-01 |
| vision | 20260821_BarbecueHouse | vat_amount | 590.81 | 466.43 |
| vision | 20260821_BarbecueHouse | vatable_sales | 3886.25 | 3886.92 |
| vision | 20260821_BarbecueHouse | discount | 388.81 | 388.69 |
| vision | 20260910_CebuPSIHoseCenter | date | 2024-02-15 | 2026-09-10 |
| vision | 20260919_CEBUSEALTRUSTAUTOSUPPLY | vat_amount | 36.0 | 32.15 |
| vision | 20260919_CEBUSEALTRUSTAUTOSUPPLY | vatable_sales | 264.0 | 267.85 |
| vision | 20260928_TRI-JMarketing | total | 740.0 | 750.0 |

## Confidence score

From `python eval/calibrate_confidence.py` (2026-12-10, same 18 receipts, photos capped at 1600 px).
A field's confidence is the probability of its least likely token (`ConfidenceScorer.cs`). Only the date and total
decide review: a receipt goes to Needs review when either scores under the threshold (`ConfidenceGate.GatedFields`).
The VAT fields are left to the VAT checks. "Misreads caught" counts misread fields whose receipt goes to review.
11 fields were misread, 5 of them on receipts the VAT/total checks didn't flag; 10 receipts were read fully right.

| Threshold | Misreads caught | Missed by checks, caught | Receipts the checks pass, sent to review | Right receipts flagged |
|---|---|---|---|---|
| 0.50 | 0/11 | 0/5 | 0/5 | 0/10 |
| 0.60 | 1/11 | 1/5 | 1/5 | 0/10 |
| 0.70 | 4/11 | 3/5 | 3/5 | 0/10 |
| 0.80 | 5/11 | 4/5 | 4/5 | 0/10 |
| 0.85 | 8/11 | 4/5 | 4/5 | 0/10 |
| **0.90** | **9/11** | **5/5** | **5/5** | **0/10** |
| 0.95 | 9/11 | 5/5 | 5/5 | 1/10 |
| 0.97 | 9/11 | 5/5 | 5/5 | 1/10 |
| 0.99 | 11/11 | 5/5 | 5/5 | 1/10 |

Misread fields and their confidence:

| Confidence | Receipt | Field | Checks flagged it |
|---|---|---|---|
| 0.507 | 20260821_BarbecueHouse | discount | yes |
| 0.599 | 20260801_SRMembershipShopping | date | no |
| 0.657 | 20231209_LAZADA_Edifier | total | no |
| 0.698 | 20260910_CebuPSIHoseCenter | date | yes |
| 0.732 | 20260919_CEBUSEALTRUSTAUTOSUPPLY | vat_amount | yes |
| 0.763 | 20240816_PETRONBASAKPARDOSERVICESTATION | date | no |
| 0.798 | 20260703_JNTIULPGSTORE | date | no |
| 0.842 | 20260919_CEBUSEALTRUSTAUTOSUPPLY | vatable_sales | yes |
| 0.911 | 20260821_BarbecueHouse | vatable_sales | yes |
| 0.938 | 20260928_TRI-JMarketing | total | no |
| 0.976 | 20260821_BarbecueHouse | vat_amount | yes |

**Chosen: `Ollama:MinConfidence` = 0.90, on the date and total only** (2026-12-10; the script's suggestion). Before, the
gate looked at every scored field at 0.95: it also sent all 5 check-missed receipts to review, but flagged 5 of the 10
right receipts too, all for a shaky VAT field. The VAT checks already catch VAT misreads (every VAT misread above was
flagged by them), so those scores now only mark the field on the review page. TRI-J's wrong total (0.938) still goes to
review because its date scored under 0.90. Gating on the total alone would have let 3 of the 5 through (two dates and
that total). It's 18 receipts and a perfect fit is partly luck: re-pick it when more receipts are labeled.

History: 0.95 was the first calibration's pick (all fields), and it was kept through the photo redaction and the 1600 px
change even though the script suggested 0.90 each time, because it then flagged right receipts at either value.

Asking Ollama for token probabilities added about 0.2 s per receipt (measured with and without). The timings in
`model_outputs/` are from a fresh run of all 18 receipts on an idle GPU.
