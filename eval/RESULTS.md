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

From `python eval/calibrate_confidence.py` (2026-12-10, same 18 receipts, re-run after photos were capped at 1600 px).
A field's confidence is the probability of its least likely token; a receipt's is its lowest field (`ConfidenceScorer.cs`).
11 fields were misread, 5 of them on receipts the VAT/total checks didn't flag; 10 receipts were read fully right.

| Threshold | Misreads caught | Missed by checks, caught | Receipts the checks pass, sent to review | Right receipts flagged |
|---|---|---|---|---|
| 0.50 | 0/11 | 0/5 | 0/5 | 0/10 |
| 0.60 | 2/11 | 1/5 | 2/5 | 0/10 |
| 0.70 | 4/11 | 2/5 | 3/5 | 1/10 |
| 0.80 | 7/11 | 4/5 | 4/5 | 2/10 |
| 0.85 | 8/11 | 4/5 | 4/5 | 2/10 |
| 0.90 | 8/11 | 4/5 | 5/5 | 2/10 |
| **0.95** | **10/11** | **5/5** | **5/5** | **5/10** |
| 0.97 | 10/11 | 5/5 | 5/5 | 5/10 |
| 0.99 | 11/11 | 5/5 | 5/5 | 6/10 |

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

**Chosen: `Ollama:MinConfidence` = 0.95**, picked on the first calibration run (before the redaction), where it was the
script's suggestion: at 0.95 all 4 receipts with a misread the checks missed went to review, and 0.97 would have sent right
receipts to review (the app scores a little lower than the eval: its prompt also asks for the category).

After the redaction the script suggests 0.90: 0.90 and 0.95 both send all 3 such receipts to review (the gate looks at a
receipt's lowest field, and WCSI's 0.959 date sits on the same receipt as an 0.876 field), but 0.95 also flags SR Membership,
read fully right at 0.948, and Lazada, read fully right at 0.923 (it scored 0.983 until its tracking number was
painted over, so covering part of a photo can shake the model's confidence in a field it still reads right). The other flagged right receipt (Flyquip) scored 0.686. Kept at 0.95 for now; re-pick it when more
receipts are labeled. The confidently wrong SR Membership date (0.999) from the first run is read right now.

Photos capped at 1600 px (2026-12-10; the earlier runs sent the full 3060x4080 photo): the median read went from 9.6 s to
4.2 s and core accuracy from 87% to 89% (14 misreads to 11). Not all better: Lazada's total is now read as 3443 for 8443
(confidence 0.657, so it goes to review). The script again suggests 0.90, which sends the same 5 receipts to review
and flags 2 right receipts instead of 5; kept at 0.95 until more receipts are labeled, as above.

Asking Ollama for token probabilities added about 0.2 s per receipt (measured with and without). The timings in
`model_outputs/` are from a fresh run of all 18 receipts on an idle GPU.
