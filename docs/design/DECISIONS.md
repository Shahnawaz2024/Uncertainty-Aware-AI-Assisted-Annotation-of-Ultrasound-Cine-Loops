# Decisions where the LLD was silent or out of date

Taken while building the backend (2026-11-12). The LLD stays the source of truth; when the team agrees with one of
these, fold it into the LLD. If you disagree, change the code to match the team's choice and delete the line here.

| # | Topic | Decision | Why | Where |
|---|---|---|---|---|
| 1 | .NET version | .NET 10 (LTS, supported to November 2028) instead of .NET 8 | .NET 8 went out of support on 10 November 2026 | `backend/global.json` |
| 2 | Reason on unflagged frames | A missing part of the score (Agreement / Uncertainty / Score unavailable) is stored even when the frame is not flagged; with both U and A, only flagged frames get a reason | TC-EW-QA01 shows "Agreement unavailable" next to R = 0.90, which is above the 0.80 threshold | `Reliability.Assess` |
| 3 | Empty mask | New reason `EmptyMask` (R = 0, always flagged) | None of the five LLD reasons describes it, and "Score unavailable" would be wrong because a score of 0 is computed | `FlagReason` |
| 4 | Weaker part on a tie | When 1 − U equals A, the reason is High uncertainty | The LLD names the weaker part but not a tie | `Reliability.Assess` |
| 5 | "Annotator opens the loop" | An explicit `POST /api/cine-loops/{id}/open` (M4); opening again changes nothing | LLD 10.3 has no endpoint for the Not started → In progress transition; an explicit call is clearer than changing status on the first save | `CineLoop.Open` |
| 6 | Frame scores | `GET /api/cine-loops/{id}/frames` lists each frame's U, A, R, flag and reason (M4) | LLD 10.3 has image and mask endpoints only | M4 |
| 7 | Review progress | "Reviewed of to review": accepted or corrected frames, of all frames that are flagged or have a decision | TC-EW-RC01 shows "2 of 5" but does not say how re-propagated or voluntarily corrected frames count | `ReviewQueue.Progress` |
| 8 | Anchor proposal order | When several intervals hold more than 25% of the change, the one with the most change gets the next anchor | LLD 3.2 does not give an order | `AnchorProposal.Propose` |
| 9 | Inference service reply | JSON with each mask as a base64 PNG; headers `X-Service-Key` and `X-Request-Id` | LLD 10.2 fixes the request (multipart) but not the reply or the header names | `services/inference/` |
| 10 | U-Net mask and U | Mask: the usual prediction plus post-processing (as in the reported Dice). U: 10 MC-dropout passes, seeded so a run is repeatable | LLD 3.2 defines U but not which pass gives the mask | `UNetEngine.segment_all` |

## Open: needs a decision before M3

- **Mask revision paths.** LLD 9.5 stores revisions as `masks/{frame}/r0001.png`, but a frame can have a working
  annotation and a review annotation (for vN), each numbering its revisions from 1, so the paths collide. Options:
  number revisions per frame across both scopes, or put the scope in the path (for example
  `masks/{frame}/review-v1/r0001.png`).

## Finding: the U-Net's uncertainty is a weak error signal

`services/inference/scripts/calibrate_threshold.py` ran LLD 3.2 steps 1–4 (validation patients 401–450, checked on
451–500). R = 1 − U for the U-Net. A bad frame has true Dice below 0.80 (NFR-AC-03).

| Structure | Bad frames (val / test) | Spearman(R, Dice) (val / test) | Calibrated threshold | Caught on test | Sent to review on test |
|---|---|---|---|---|---|
| LV cavity | 1 / 3 of 1771 / 1593 | +0.31 / +0.34 | 0.543 (from 1 frame) | 0 of 3 | 0% |
| Myocardium | 133 / 89 | +0.14 / −0.10 | 0.590 | 81% | 76% |
| Left atrium | 142 / 89 | +0.46 / +0.19 | 0.567 | 84% | 52% |

At the starting threshold of 0.80 every frame is flagged (100% caught, 100% reviewed). The mean Dice of
propagated frames on the test patients is 0.934, 0.878 and 0.891, above the 0.85 of TC-EW-NF03. Per LLD 3.2 step 4
("if R predicts errors poorly, raise the threshold rather than trusting the score"), the thresholds stay at 0.80
until the team decides; SAM 2's agreement A, or a structure-specific uncertainty, may separate good and bad frames better.
