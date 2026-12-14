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
| 11 | Mask revision paths | Working revisions keep `masks/{frame}/r0001.png`; review revisions of version vN go to `masks/{frame}/v{n}/r0001.png` | Both scopes number revisions from 1, so the LLD path alone would collide | `ArtifactPaths.Mask` |
| 12 | Propagated masks on disk | A propagated revision points at the job's output file (`jobs/{jobId}/fused/000005.png`) instead of a copy under `masks/` | The file is already immutable; a copy would add nothing | `PropagationJobRunner` |
| 13 | Upload | One loop per request: a NIfTI file, a video (`.mp4`, `.mpg`, `.mpeg`, `.avi`), or the PNG/JPEG frames of one loop ordered by file name. NIfTI and video go to the inference service's `/v1/decode` (OpenCV's FFmpeg reads the video to the end, as 8-bit grayscale); the frame rate a video states is stored on the cine loop (none for NIfTI or images). E03 for a file that cannot be decoded, fewer than 2 or more than 300 frames, or a video mixed with other files. Updated 2026-11-17 (Milestone V) | LLD M2 puts MPEG decoding in the API, which would need FFmpeg installed on every server; the Python service already ships it inside OpenCV, as it already decodes NIfTI. `.mp4` and `.avi` are added because that is what OpenCV and most tools write | `CatalogService.UploadLoopAsync`, `echowave_inference/video.py` |
| 14 | Propagation without saved anchors | The first and last frames are used as the anchors | LLD 3.2: they are always anchors | `PropagationJobService.StartAsync` |
| 15 | Order of the propagation gate | Role and status (E02, E09), then anchor masks (E05), then an active job (E06), then service readiness (E07) | The cheapest checks first; the service is contacted last | `PropagationJobService.StartAsync` |
| 16 | Local database | PostgreSQL 16 for Windows; binaries from `PATH` or the standard installer location, data configurable with `ECHOWAVE_PG_DATA`; secrets in `dotnet user-secrets` | Works with a user-managed cluster or an existing PostgreSQL 16 installation | `backend/scripts/dev-db.ps1` |
| 17 | Odd frame sizes in MP4 | `make_videos.py` pads a loop with an odd width or height with one black row (bottom) or column (right); nothing is scaled. The manifest gives the original and the video size; the evaluation crops back | MPEG-4 and H.264 store colour at half resolution and need even sizes; OpenCV otherwise drops a row without warning (519 rows came back as 518). 72 of the 100 test loops have an odd side | `echowave_inference/video.py` |
| 18 | Browser-playable copies | Each CAMUS video is also written in H.264 (`*_h264.mp4`) with the FFmpeg built into OpenCV; no system FFmpeg is installed | The brief asks for H.264 only if FFmpeg is present; OpenCV's own FFmpeg already writes it, so nothing needs installing | `make_videos.py` |
| 19 | Scoring the video runs | Dice, U and R are reported over the propagated frames only; the ED and ES anchor frames come back as the reference mask (Dice 1) and are marked `anchor` in `frames.csv`. Overlay videos run at 5 fps so each frame can be seen; the loop videos keep the original rate | Counting the anchors would raise every mean without measuring anything | `evaluate_videos.py` |
| 20 | The five completeness checks | (1) every frame has a mask; (2) every anchor has a mask drawn by a person (the Annotator's, or a correction copied back on return); (3) nothing is out of date; (4) no propagation or re-propagation job is queued or running; (5) every flagged frame, and every re-propagated frame, has a decision. Submission needs 1–4 and answers E06, E05 or E08 (naming the intervals to propagate again); approval needs all five and answers E10 with the first failure as the message and every failure in `details`. `GET .../completeness` shows them (Not applicable for check 5 before review). Added 2026-11-18 (M5) | LLD 3.2, 8.3 and UC-22 name "five completeness checks" without listing them; LLD 5.4 says M8 checks "no job is active, nothing is out of date and every flag is decided" | `Completeness.Evaluate` |
| 21 | Correcting a frame | Three ways in, one rule: `POST .../frames/{n}/decision` as JSON `accept` or `reject`, or as multipart `decision=correct` with the mask; and the reviewer's `PUT .../frames/{n}/mask` while Under review is a correction too. Decisions on anchor frames are refused (E02, 409): they are trusted already, and a wrong anchor is a reason to return the set (UC-18 alternative flow). Any propagated frame, flagged or not, can be accepted or corrected | LLD 10.3 lists the decision endpoint for "accept, or reject" and PUT mask for "Annotator, Reviewer"; the brief puts correct on the decision endpoint | `ReviewService`, `CineLoopReviewController` |
| 22 | Recording a rejection | The re-propagation job stores the submitted version and the rejected frame. The rejected frame is recorded as Re-propagated only when the run succeeds, in the same transaction as the new masks; a failed or cancelled run changes nothing, not even that decision. While the job runs, decisions inside its interval are refused (E02) and frames outside it can still be decided (LLD 8.4); returning and approving wait for it. The runner stores the results under the loop's lock and skips any frame the reviewer has trusted meanwhile | LLD 3.2 rules 4 and 6 together: the decision is "recorded as Re-propagated", yet a failed run must leave "nothing in the interval" changed | `PropagationJobRunner`, `ReviewService.RejectAsync` |
| 23 | What a return carries back | The reviewer's corrected masks are copied into the working set as anchors with an expert-corrected revision (author: the reviewer). Their neighbouring intervals go out of date (decision of LLD 3.2), so the Annotator propagates again before resubmitting (E08 otherwise). Accepted frames and re-propagated review masks are not carried; the next propagation regenerates them | LLD 6.3: "reviewer corrections are copied into the working set as trusted frames"; LLD 3.2 rule 1: "a corrected frame becomes an anchor for any later propagation" | `ReviewService.ReturnAsync` |
| 24 | Version folders | `versions/v{n}/masks/{frame:06d}.png` holds a copy of every frame's mask and `manifest.json` lists each frame's mask file, SHA-256, origin, scope, revision, author or model, U, A, R, flag and reason (approved versions add the decision, reviewer and time). For a corrected frame the scores are those of the propagated mask it replaced. Submission, decisions, return and approval lock the loop's row (`SELECT ... FOR UPDATE`) for their transaction, so a version number is written once; files left by a run that never committed are removed before writing | LLD 9.1 and 9.5 fix the folder and its content but not the manifest's fields, nor what happens when two requests submit or approve at once | `VersionFolder`, `IAppDbContext.LockLoopAsync` |
| 25 | Export | Built during the request; `POST /api/export-jobs` answers 201 with the finished job (Succeeded with the file, or a Failed row with the reason) instead of 202. Exactly one of `loopIds`, `taskId`, `datasetId`: named loops must all be approved (E10 names the first that is not); a task or dataset exports its approved loops (E10 when there are none). Only the Manager exports (since decision 37; an Expert Reviewer could export the loops of tasks they reviewed before); the job can be opened by the Manager and by whoever asked for it. ZIP: `manifest.json`, `masks/{loop name}/{frame:06d}.png` (the id's first 8 characters added when two loops share a name) and `review_log.csv` from the audit rows of the review actions | The package holds only masks, so building it takes about a second; the LLD's "long work returns 202" can be met by moving `ExportService.CreateAsync` to the worker if exports grow (whole datasets with frames) | `ExportService` |
| 26 | The loop's current mask, reopening, and approved loops | `GET .../frames/{n}/mask` returns the mask of the current set: the review set while Under review, the approved version once Approved, else the working set. `POST .../open` also reopens a returned set (extends decision 5). Any reviewer action on an approved loop is E09 ("This cine loop is read-only.") rather than E02 | One endpoint per screen state keeps the client simple; TC-EW-NF04 expects edits after approval to be refused as read-only | `LoopQueryService.MaskAsync`, `CineLoop.EnsureReviewableBy` |
| 27 | Changing a role | Allowed, as TC-EW-UT01 step 3 asks, but only while the account is the Annotator of no unfinished task (the Expert Reviewer too, before decision 37) (E02 otherwise), and never for the last active Manager. A token issued before the change is refused (E01 "Your role has changed. Sign in again."), since its role claim would still grant the old role. Agreed with the user on 2026-11-18 (M6) | The brief says the role is set at creation; the test case changes it. A task must keep an Annotator and an Expert Reviewer of the right roles (LLD 9.4) | `AccountRules.EnsureCanChangeRole`, `AccountService.GetActiveUserAsync` |
| 28 | Account rules | Usernames: 3–64 of `a-z 0-9 . - _`, stored in lower case, unique (409). Passwords: 10–128 characters, set by the Manager at creation or by a reset (`PUT /users/{id}/password`); there is no self-service change yet. The last active Manager cannot be suspended or demoted, and a Manager cannot suspend their own account; editing and suspending lock the account and the active Managers so two Managers cannot remove each other at once. Suspending is allowed with unfinished tasks; the reply lists them (reassignment is not built) | LLD 9.4 has no account fields; these keep the platform administrable | `AccountRules`, `AccountService` |
| 29 | Idempotency-Key | Optional header on propagation start, submission, approval and export (LLD 11.2, brief M6), and also on frame decisions (a reject starts a job) and returns. Kept per user and key in `idempotency_keys`. Same key and request (method, path, query, media type, body; a multipart boundary is ignored): the first response again with `Idempotent-Replayed: true`. Same key, different request: 409 `Validation`. A key still running: 409. Only 2xx responses are stored, for 24 hours; a failed request changed nothing (LLD 3.4), so its key may be sent again. A pending key older than 2 minutes (the API stopped mid-request) is taken over | LLD 11.2 names the mechanism only; storing only successes avoids replaying a stale error after the cause is fixed | `IdempotencyMiddleware` |
| 30 | CI database | The workflow's PostgreSQL 16 container uses `trust` authentication, so no password is kept in the repository; `ECHOWAVE_REQUIRE_TEST_DB=1` turns a missing database into failed tests instead of skipped ones. PyTorch comes from the CPU-only index to keep the download small | A CI run must not pass by skipping the database and API tests | `.github/workflows/ci.yml`, `TestDatabase` |
| 31 | Change score | Brief M7, not LLD 3.2's mean absolute difference (agreed with the user on 2026-11-18). Frames shrunk to 128 x 128 (area interpolation) and blurred (Gaussian 5 x 5, σ 1), as LLD 3.2 says. Frame i against i − 1: motion = mean Farneback optical-flow length (pyramid 0.5, 3 levels, window 15, 3 iterations, poly_n 5, σ 1.2), appearance = 1 − SSIM (scikit-image, data range 255); below 0.01 px and 1e-4 they count as 0 (Farneback finds ~3e-5 px between identical frames). "Normalised over the loop" = each divided by its loop total, so each is a share of the change; score = 0.5 × motion share + 0.5 × appearance share; frame 0 = 0; the scores add up to 1. The weights are equal, as the brief asks; on 10 CAMUS loops the two measures agree (Spearman 0.68 median) and the LLD score proposes the same anchors, so the 25% rule sees no difference | Dividing by the total keeps the proportions the 25% rule works on; min–max scaling would set the quietest frame to 0 | `echowave_inference/change.py` |
| 32 | Anchor proposal endpoint | `GET /api/cine-loops/{id}/anchor-proposal` for the Manager and the task's people, in any status: it scores the frames each time (about 0.1 s), runs `AnchorProposal.Propose`, and returns the proposal with every frame's scores and each stretch's share. It saves nothing and writes no audit row (no state changes); the Annotator saves anchors with `PUT .../anchors`. E07 when the service cannot be reached | LLD 10.3 lists no endpoint for UC-13 | `AnchorSelectionService` |
| 33 | Reliability weight w = 0 | `Reliability.StartingWeight` is 0, so R = A whenever the agreement exists (U still scores a frame without A, and is still shown). A flagged frame with both parts then always gives "Low agreement", since U is not part of R. The threshold stays at the LLD's 0.80 and the bad frame at Dice < 0.80 (NFR-AC-03). Chosen on validation patients 401–450 of the anchor-tracking calibration (2026-11-26, see the finding below); the user asked for the change on 2026-11-26 | LLD 3.2 starts at w = 0.5 and says to adjust it; on validation every share given to U made R rank frames worse. **Provisional (2026-12-03):** "worse" was measured against the in-between reference masks, which an image-blind interpolation matches almost exactly (finding "The in-between reference masks"); recheck against per-frame expert masks | `Reliability`, `services/inference/scripts/choose_reliability.py` |
| 34 | Flags per stretch | The untrusted frames between two trusted frames (a stretch) are flagged together when the stretch was scored with the agreement A: if any is below the threshold (or has no score, or an empty mask), every other one is flagged with the reason `WeakStretch` and keeps its own R. Without A (per-frame U-Net, R = 1 − U) each frame keeps its own flag, so TC-EW-RC01–RC03 are unchanged. Applies to first propagation and to re-propagation after a rejection. Delegated by the user on 2026-12-03 after they found the 0.80 threshold "wrong" on a loop where every frame scored 0.851–0.858 | A is set by the pair of trusted frames a stretch is tracked from and barely moves inside it: on CAMUS 94–99% of its variance lies between loops, its span within a loop is 0.008–0.022, it does not rank frames within a loop (Spearman with Dice −0.00 to +0.14), and 566 of 600 loops were already all-flagged or none-flagged. A per-frame threshold on it only picked an arbitrary subset of a weak stretch. Cost on CAMUS test: 522 of 4779 masks flagged instead of 416; all 27 below Dice 0.80 still caught. A per-frame signal needs per-frame expert truth to calibrate (finding "The in-between reference masks") | `Reliability.AssessStretch`, `FrameResult.FlagStretch`, `PropagationJobRunner` |
| 35 | Frame-by-frame progress | Asked for by the mentor (2026-12-09): show which frames are done, not only that a job runs. The service segments an interval's frames in order and records each one as it finishes; `GET /v1/progress/{request_id}` (lock-free, latest 32 requests) returns them. While `POST /v1/propagate` is open, the API's client asks for it every 0.5 s and reports the count through `IProgress<PropagationProgress>`; `PropagationJobRunner` writes it to `propagation_intervals.frames_done` (migration `IntervalFramesDone`) at most every 0.4 s, straight to the row and only between waits, so the context is never used by two threads. A succeeded interval counts all its inner frames. `JobView` and its intervals carry `framesDone` / `framesTotal`. The desktop shows a strip of the loop's frames (anchor, done, working, waiting, failed) with a count, a bar and the time left, on the Annotator's propagation screen and in the reviewer's re-propagation panel. A failed progress poll is skipped: progress never fails a propagation | LLD 7.4 only reports intervals done; the brief's `IProgress` hook was unused | `app.py` (`ProgressBoard`), `RemotePythonPropagationService.WatchProgressAsync`, `PropagationJobRunner.PropagateShowingProgressAsync`, `MainWindow.FrameProgress` |
| 36 | Anchors anywhere, chosen by the AI | Asked for by the mentor and chosen by the user (2026-12-09), after the finding "Where the anchors go". **Deviates from LLD 3.2** ("the first and last frames are always anchors") **and from TC-EW-KF01/KF02** (which expect frames 0 and N − 1): a loop needs at least 2 anchors, anywhere. Proposal (`AnchorProposal.Propose`, replacing the 25% split): one anchor per 10 frames (at least 2, at most 20% of the frames), each where the change built up crosses 1/2k, 3/2k, … (the middles of k equal shares of the change score, decision 31); a still loop gets evenly spaced anchors (`AnchorProposal.Even`). The `change` rule equalled `even` within 0.05 frames of effort on both splits and was taken because it follows the video (the mentor asked for a dynamic choice); CAMUS half cycles get 2 or 3 anchors. A loop opened for the first time without anchors saves the proposal (audit `AnchorsProposed`), or evenly spaced anchors when the service cannot score it; a job without saved anchors uses `Even`. The frames before the first anchor and after the last form one-sided intervals (`FrameInterval.Covering`; `propagation_intervals.trusted_start` / `trusted_end`, migration `IntervalTrustedEnds`, existing rows true): the service tracks them from that anchor only (`temporal.one_sided_masks`), the mask is the track (the U-Net mask if lost), largest region, and A is the Dice of the track and the U-Net mask (`fuse_one_sided`, method `one-sided-optical-flow-unet`), so R = A as everywhere (decision 33). The stretch rule (34) does not apply to them: each keeps its own flag. Rejecting a frame with no trusted frame on one side re-propagates to that end of the loop, one-sided. The desktop shows no "required anchor", lets any anchor go while 2 remain, and "Use the AI's anchors again" replaces the anchor set | LLD 3.2's fixed ends made the anchors the same frames on every loop; on CAMUS, anchors inside the loop with this one-sided score needed less work and were more accurate, and the AI-filled ED/ES frames scored 0.960 / 0.937 / 0.942 against the expert masks | `AnchorRules`, `AnchorProposal`, `FrameInterval.Covering`, `AnnotationService.OpenAsync`, `AnchorSelectionService.InitialAnchorsAsync`, `Repropagation.Plan`, `PropagationJobRunner`, `app.py`, `temporal.py`, `MainWindow` |
| 37 | Two roles: Manager and Annotator | Asked for by the user (2026-12-10: "the annotator should also be the reviewer. There should be manager and annotator"), with the Manager approving. **Deviates from LLD 2.1 and 9.4** (three roles; a task names an Expert Reviewer). The task's Annotator draws, propagates, submits, and then checks the flagged frames of the submitted set (accept, correct, reject → re-propagation; `PUT .../mask` while Under review is a correction, decision 21). Any active Manager sees completeness and returns (with a reason) or approves (`CineLoop.EnsureApprovableBy`, E02 for anyone else, E09 once approved); export stays Manager-only (decision 25's reviewer export is gone). Migration `TwoRoles` turns every `ExpertReviewer` account into an `Annotator` and drops `annotation_tasks.reviewer_id`; it has no Down (the old reviewer of a task cannot be recovered). The `reviewer_id` columns of decisions, returns and approved versions stay and record who acted (the Annotator for decisions, the Manager for returns and approvals). Development seeding makes `manager` and `annotator` only. Decision 27's role change now concerns the Annotator of unfinished tasks only. In code comments and the review screens, "reviewer" now means whoever checks the flags: the task's Annotator | One person checks the frames they annotated, and the Manager, who already owns tasks and export, signs the set off; the five completeness checks (decision 20) still gate submission and approval, so approval cannot skip a flagged frame | `Role`, `AnnotationTask`, `CineLoop.PermittedActions`, `ReviewService`, `ApprovalService`, `Hosting`, migration `TwoRoles`, `MainWindow` |
| 38 | Optimal anchor placement (dynamic programming) | Asked for by the user (2026-12-10: "for selecting the frames use an algorithm"; they chose an optimal DP that also picks the number of anchors). Replaces decision 36's placement and count; everything else of 36 stays. A frame's distance from frame 0 is its change in motion pixels of the 128 x 128 frame: D[f] = the sum of score x the loop's total motion up to f (score and motion from `/v1/change-scores`, decision 31), plus a floor of 0.001 x the mean step per frame (or 0.001 on a still loop) so that still stretches still count frames. An anchor set's cost is the largest distance from a frame to the anchor it is filled in from: one-sided before the first and after the last anchor, the nearer anchor in between. For k anchors, `AnchorProposal.Optimal` finds the smallest cost exactly (minimax DP over the last anchor, O(k n² log n)) and then, among the sets within that cost (tolerance 1e-9), the one with the smallest sum of distances; ties go to the earliest set. `Propose` takes the fewest anchors in [2, 20% of the frames] whose cost is within `MotionBudget` = 2.4, or, when even the cap cannot get there (one frame-to-frame jump larger than the budget), the fewest that do as well as the cap. The budget was chosen on validation (patients 401–450) by a rule written before the run: the lowest effort (anchors + flagged frames per loop and structure) that leaves no more bad frames unflagged than the earlier rule, mean Dice as the tie-break; it gave 2.395, rounded to 2.4 (same validation result). The same algorithm is in `echowave_inference/anchors.py`; both are tested against the same cases and against brute force; `check_anchor_proposal.py` found the API and Python identical on 10 test loops (2026-12-14) | On CAMUS it saves a little work at nearly the same accuracy (finding "Optimal anchor placement"); on longer or uneven loops it places more anchors where the heart moves, which the earlier fixed one-per-10-frames count could not | `AnchorProposal` (`Distances`, `Cost`, `Optimal`, `Propose`, `Plan`), `AnchorSelectionService`, `echowave_inference/anchors.py`, `services/inference/scripts/anchor_dp_eval.py` |

## Not built yet (later phases)

- Auto-save of drawings, and SAM 2 / MedSAM2 with forward and backward agreement A.
- Users changing their own password, and reassigning a suspended person's tasks.
- ROI-box saving, and so the submission and export of ROI-box tasks (submitting one is refused with E02).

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

Provisional (2026-12-03): the true Dice here is against the in-between reference masks, not expert masks. An
image-blind interpolation matches those masks almost exactly, so a frame where the image-based U-Net departs from them
need not be wrong; this finding may say more about the reference than about U (see "The in-between reference masks").

### Bidirectional tracking experiment

Set `ECHOWAVE_TEMPORAL_PROPAGATION=true` in the inference service environment to evaluate the optical-flow
mode. It tracks masks independently from the two trusted endpoints, measures their Dice overlap as A, and
uses the U-Net to resolve pixels where the tracks disagree. Model uncertainty is measured around the fused
contour when entropy is available. The backend combines the signals as R = w(1 − U) + (1 − w)A; w was 0.5 during
this experiment and is 0 since decision 33 (R = A).

An exploratory run with CAMUS reference anchors flagged 59 of 96 predictions on the patient0460 demo
at the existing 0.80 cutoff. Across the four sampled test loops, it flagged 141 of 201 predictions,
including all five with Dice below 0.80. The five low-Dice predictions were all left atrium, so the sample
does not establish low-Dice recall for the other structures. Anchor tracking is now the service default.
Production cutoffs still use the dataset or task setting. Run `python services/inference/scripts/calibrate_threshold.py --temporal`
to evaluate candidate thresholds on validation patients 0401–0450 and check them on test patients 0451–0500.
The report is separate from the archived independent U-Net evidence.

### Anchor-tracking calibration (2026-11-26)

`calibrate_threshold.py --temporal` ran all 50 validation and 50 test patients (both views, ED and ES reference masks as
anchors; results in `outputs/calibration_temporal/`, private). Anchor tracking raises the mean Dice of propagated frames
to 0.961 / 0.930 / 0.941 on validation and 0.960 / 0.931 / 0.939 on test (LV cavity / myocardium / left atrium), and
leaves almost no bad frames: Dice < 0.80 in 0 / 0 / 12 validation and 0 / 7 / 20 test frames of 1771 and 1593 per structure.

`choose_reliability.py` compared w = 0 to 1 on validation. Spearman(R, Dice) falls steadily as w grows: +0.46 / +0.29 /
+0.50 at w = 0, +0.33 / +0.10 / +0.38 at the LLD's 0.5, +0.11 / −0.15 / +0.05 at w = 1 (U alone). So w = 0 (decision
33). There are too few bad validation frames to calibrate a threshold on them, so 0.80 stays. Checked once on test:

| Structure | Flagged at R < 0.80, w = 0.5 (val / test) | Flagged at R < 0.80, w = 0 (val / test) | Dice < 0.80 caught on test, w = 0 | Dice < 0.85 caught on test, w = 0 |
|---|---|---|---|---|
| LV cavity | 919 / 645 | 38 / 6 | none bad | none bad |
| Myocardium | 1662 / 1467 | 239 / 137 | 7 of 7 | 14 of 24 |
| Left atrium | 1358 / 1093 | 357 / 273 | 20 of 20 | 37 of 39 |

On test, 416 of 4779 propagated masks (8.7%) go to review instead of 3205 (67%) at w = 0.5, and every one of the 27
masks below Dice 0.80 is among them (NFR-AC-03 met). Myocardium is the weak spot: 10 of its 24 test masks between Dice
0.80 and 0.85 are not flagged. The independent reviewer study is still needed to show the effect on review time.

### Baselines and degraded anchors (2026-11-26)

`services/inference/scripts/robustness_eval.py` on the 50 test patients (results in `outputs/robustness/`, private).
Mean Dice of propagated frames with the reference anchors (frames below 0.80 in brackets), LV cavity / myocardium /
left atrium:

| Method | LV cavity | Myocardium | Left atrium |
|---|---|---|---|
| U-Net alone | 0.934 (3) | 0.878 (89) | 0.891 (89) |
| Copy nearest anchor | 0.934 (5) | 0.905 (75) | 0.936 (21) |
| Optical flow, one direction | 0.945 (2) | 0.907 (30) | 0.899 (127) |
| Optical flow, nearer of two tracks | 0.960 (0) | 0.936 (6) | 0.938 (26) |
| Fused (production) | 0.960 (0) | 0.931 (7) | 0.939 (20) |

Tracking from both anchors gives the gain; resolving disagreement with the U-Net adds almost nothing to Dice. What the
two-track design adds is A, the score that decides the flags. Copying the nearest anchor is already strong because CAMUS
half-sequences move little between ED and ES.

Degraded anchors (shrunk or grown 3 px, shifted 5 px, or each anchor independently off by up to 3 px and 3 px of
movement; anchor Dice 0.92–0.97) lower the mean Dice by 0.003–0.017 and raise the share flagged (myocardium 9% → 7–29%,
left atrium 17% → 14–26%). Every mask below Dice 0.80 is still flagged in every case except anchors shifted 5 px, where
3 of 6 myocardium masks below 0.80 are missed. No real annotator drew these anchors.

### Structure-wise and lesion-wise metrics (2026-11-26)

Asked for by the mentor: lesion-wise Dice, IoU, sensitivity and specificity besides the mean Dice and IoU.
`services/inference/scripts/detailed_metrics.py` on the 50 test patients (results in `outputs/detailed_metrics/`,
private). CAMUS has no lesions, so each connected region of a structure is treated as a lesion, with BraTS 2023
matching (a missed region and every extra region that touches no reference region count as 0). Lesion-wise
specificity is undefined, so the pixel specificity is reported. LV cavity / myocardium / left atrium:

| Set | Dice | IoU | Sensitivity | Specificity | Lesion-wise Dice | Extra regions |
|---|---|---|---|---|---|---|
| U-Net, ED/ES images (200) | 0.939 / 0.886 / 0.891 | 0.887 / 0.797 / 0.809 | 0.949 / 0.886 / 0.954 | 0.993 / 0.986 / 0.991 | same as Dice | 0 |
| Propagated, current method (1593 each) | 0.960 / 0.931 / 0.939 | 0.924 / 0.872 / 0.888 | 0.961 / 0.930 / 0.955 | 0.996 / 0.992 / 0.996 | same as Dice (was 0.948 / 0.894 / 0.926) | 0 (was 21 / 67 / 23) |
| Propagated, U-Net alone | 0.934 / 0.878 / 0.891 | 0.877 / 0.784 / 0.808 | 0.940 / 0.876 / 0.950 | 0.993 / 0.986 / 0.991 | same as Dice | 0 |

Every reference region is found in every set. Every reference mask in the test set is a single region, but tracking
left small detached pieces in 147 of 4779 propagated masks (most in the myocardium), each a false-positive lesion. Since
2026-11-29 `fuse_masks` keeps only the largest connected region (holes are kept, so a closed myocardium ring is not
filled), measured after A, which is computed on the two tracks as they are. Rerun on all patients: no extra region is
left and the lesion-wise Dice and IoU now equal the pixel values (myocardium lesion-wise Dice 0.894 → 0.931); pixel
Dice, the flags (6 / 137 / 273 on test) and the 27 of 27 masks below Dice 0.80 caught are unchanged to four decimals.

### The in-between reference masks (2026-12-03)

CAMUS's expert drew masks only at ED and ES (CAMUS website and Leclerc et al. 2019). The half-sequence masks
(`*_half_sequence_gt`) of the frames in between come with the NIfTI release and their origin is not documented; even at
ED and ES they are not the expert files (none of 200 test images identical, median Dice 0.996). Every propagated-frame
result above is scored against them, and the anchors there are their ED and ES masks.

An image-blind baseline matches them almost exactly. `evaluation.shape_interpolation` blends the ED mask into the ES
mask by signed distance, in proportion to the frame's position, and never reads an image; it is now the first row of
`robustness_eval.py`. Test patients, mean Dice (95% interval over patients), LV cavity / myocardium / left atrium:
shape interpolation 0.994 (0.993–0.994) / 0.978 (0.975–0.980) / 0.988 (0.987–0.989), no frame below 0.80; production
0.960 / 0.931 / 0.939. Poor-quality images score no lower than good ones. Real per-frame tracings could not be matched
this closely without the image, so these masks are most likely interpolated or propagated from ED and ES. Consequences:
- The propagated-frame Dice, the "bad frames", the flag recall (27 of 27) and the baseline ranking measure closeness
  to these masks, not accuracy against an expert. The 27 bad frames also come from only 5 patients (myocardium 7 from
  one, left atrium 20 from four): 95% lower bounds on recall 0.59 and 0.83, with frames treated as independent.
- Decision 33 (w = 0) and the weak-U finding are provisional: a frame where the image-based U-Net departs from a
  smooth reference may be right.

**Against the expert masks only.** `expert_endpoint_eval.py` (results in `outputs/expert_endpoints/`, private) makes
one expert mask the only anchor, propagates across the whole half cycle (11–29 frames, median 17) and compares the far
frame with the other expert mask, both directions: 200 comparisons per structure and split. Test patients:

| Method | LV cavity | Myocardium | Left atrium |
|---|---|---|---|
| Copy the anchor (no motion) | 0.759 (0.742–0.776) | 0.662 (0.642–0.682) | 0.773 (0.750–0.795) |
| Optical flow from the anchor | 0.917 (0.911–0.923); 1 below 0.80 / 1 patient | 0.856 (0.847–0.863); 16 / 8 | 0.859 (0.845–0.873); 34 / 19 |
| U-Net on the far frame | 0.939 (0.934–0.944); 1 / 1 | 0.886 (0.880–0.891); 5 / 5 | 0.891 (0.880–0.900); 8 / 6 |

Validation patients give the same order (tracking 0.906 / 0.842 / 0.857, U-Net 0.939 / 0.878 / 0.902). Tracking drifts
over a whole half cycle and the U-Net, which looks at the frame, does better on every structure. Production never
tracks this far (every untrusted frame lies between two trusted ones), so this does not rank the production method,
but it shows the in-between masks favour tracking over the U-Net, the opposite of what the expert masks show. The
method choice (tracking fused with the U-Net), w = 0 and the flags need per-frame expert truth to settle: a
clinician tracing one middle frame on 20–40 validation loops would be enough to start.

### Paired review-impact study

Use held-out patients 0471–0490, both views and three structures, with one validation-selected threshold per
structure and one checkpoint. Use `backend/scripts/run_camus_loop.py --review --report outputs/paired_review`
with explicit patient, view, structure and threshold for each run. ED and ES reference masks supply only the
anchors. The reviewer sees the queue head's cine image and current generated mask. Each decision is made
before viewing reference masks or frame Dice. Corrections come from independently drawn binary PNGs.
The script records the action sequence and compares the same non-anchor indices in the submitted and
approved versions. `--summarize-review outputs/paired_review` requires all 120 runs before reporting impact.

Not untouched data (noted 2026-12-03): patients 0471–0490 belong to the test set 451–500, which was already used to
choose anchor tracking (four sampled test loops), the largest-region cleanup and the baselines. CAMUS has no patient
left that no decision has seen (1–400 trained the model, 401–450 chose the epoch and w), so the study keeps these
patients and every report of it must state the overlap. Its "approved-mask Dice" is also against the in-between
reference masks, with the limits of the finding above.

## Finding: the MP4 videos give the same result as the NIfTI files (2026-11-17)

`services/inference/scripts/evaluate_videos.py` ran the 100 test loops (patients 451–500, both views) from the MP4
videos of `make_videos.py` and from the NIfTI files, through `/v1/decode` and `/v1/propagate`, with the reference ED
and ES masks as anchors. The mp4v compression changes the pixels by 1.40 ± 0.05 grey levels (of 255). Mean Dice of the
propagated frames from MP4 / NIfTI: LV cavity 0.934 / 0.934, myocardium 0.878 / 0.878, left atrium 0.891 / 0.891; the
largest change on one frame is 0.062 (left atrium). Video input is therefore safe for evaluation; the remaining errors
are the U-Net's (worst loop: patient0463 2CH, a left-atrium mask spilling below the atrium). Every frame is still
flagged at R < 0.80, as in the calibration finding above.

## Finding: on CAMUS the anchor proposal is close to evenly spaced anchors (2026-11-18)

`backend/scripts/check_anchor_proposal.py` asked the API for the anchor proposal of 10 test loops (patients 451–455,
both views; 13 to 23 frames).
- **Scores:** every change score matched the script's own recomputation to within 1e-6, and every proposal followed
  the rule.
- **Anchors:** each loop got 2 to 4 anchors and reached the 20% cap; a loop under 15 frames allows no extra anchor.
- **Even change:** CAMUS half sequences change almost evenly from ED to ES. The largest frame score is 1.13–1.67 × the
  mean (coefficient of variation 0.08–0.20), so each extra anchor falls where half of a stretch's change has built up,
  near its middle.
- **LV area:** every extra anchor next to the middle of the loop sits on the frame where the LV cavity area is halfway
  from ED to ES. That frame is also the loop's middle in all 10 loops, so this says little on its own.
- **Score choice:** LLD 3.2's mean absolute difference proposes the same anchors in all 10 loops, so the choice of
  score (decision 31) does not change the proposal on CAMUS.
- **Where it may matter:** full cycles, uneven loops or non-CAMUS data could show a difference. The results are in
  `outputs/anchor_check/` (private: CAMUS data).

## Finding: where the anchors go (2026-12-09)

The mentor asked for anchors chosen by the AI anywhere in the loop, not always the first and last frames, and for
results that do not rest on loops and anchors we picked. `services/inference/scripts/anchor_placement_eval.py` placed
2, 3 or 4 anchors on every validation and test loop (200 loops, three structures) with seven rules: `ends` (first and
last, evenly between), `proposal` (the app's suggestion), `random` (5 draws per loop), `even` (the middles of k equal
parts), `change` (equal shares of image change), `uncertain` (frames where the U-Net is least sure) and `adaptive`
(add the frame with the lowest R). Propagation is the service's; frames outside the outer anchors are tracked from
one side only and have no A. Anchors take the CAMUS mask of their frame. Results in `outputs/anchor_placement/`
(private). The selection rule was written before any result: per k, the lowest effort (anchors + flagged frames per
loop and structure) that misses no more bad frames (Dice < 0.80) than `ends`, chosen on validation.

- **Accuracy does not depend on our anchors.** Random anchors keep the mean Dice at 0.955 / 0.961 / 0.965 (k = 2 / 3 /
  4, test), against 0.944 / 0.958 / 0.967 for `ends`.
- **With today's scoring, `ends` wins at every k (the pre-set rule).** One-sided frames are scored R = 1 − U, which
  flags almost all of them (decision 33's finding): on test, `even` costs 7.6 / 6.7 / 6.7 per loop against 3.7 / 3.3 /
  4.1 for `ends`, and random anchors 9.2 / 8.2 / 7.9 with 65 / 35 / 5 bad frames unflagged.
- **Scoring one-sided frames by the Dice of their track and the U-Net mask changes this** (exploratory, chosen after
  seeing validation; test unseen until then). `even` then costs 2.5 / 3.3 / 4.1 per loop on test (`ends` 3.7 / 3.3 /
  4.1) with a higher mean Dice, 0.964 / 0.969 / 0.974 (`ends` 0.944 / 0.958 / 0.967), and misses no bad frame at any k on
  either split. Random anchors improve too (missed 22 / 8 / 2) but stay the weakest.
- **Against the expert masks.** CAMUS's first and last half-sequence masks equal the expert ED and ES files up to
  resampling (Dice 0.996 / 0.996 / 0.999 for LV cavity / myocardium / left atrium, minimum 0.988, at most 0.3% of the
  pixels). With `even`, the AI fills in ED and ES; on test they score 0.960 / 0.937 / 0.942 for k = 2 (0.976 / 0.964 /
  0.963 for k = 4), none below 0.80, above the U-Net alone on those frames (0.939 / 0.886 / 0.891) and one-way tracking
  over the whole half cycle (0.917 / 0.856 / 0.859).
- **Worse than simple rules:** `uncertain` (higher effort, missed bad frames) and `adaptive` (lower Dice).
- **Caveat:** anchors other than ED and ES take the in-between masks of undocumented origin (finding "The in-between
  reference masks"), and so does the Dice of the inner frames; the ED/ES check above is the only expert-based part.
- **Consequence for the app:** dropping the first/last rule only pays together with a score for one-sided frames.
  Built as decision 36 (2026-12-09). An API run on four test loops (0476 2CH LA, 0451 4CH LV, 0484 2CH LA, 0462 4CH
  myocardium) placed 2–3 anchors inside each loop; the AI-filled ED/ES frames scored 0.82–0.98 against the expert masks,
  and the two lowest (0484, 0.823 and 0.958) were flagged.

## Finding: optimal anchor placement (2026-12-14)

`services/inference/scripts/anchor_dp_eval.py` propagated every validation and test loop (200 loops, three structures)
with the earlier rule (decision 36: one anchor per 10 frames at the middles of equal shares of the change) and with
the DP sets for k = 2 to 6, scored as in production (stretch rule between anchors; one-sided frames flagged by the Dice
of their track and the U-Net mask). Results in `outputs/anchor_dp/` (private). The budget and the selection rule were
fixed on validation; test was read once.

| Split | Rule | Anchors per loop | Effort per loop | Mean Dice (95% CI) | Bad frames missed |
|---|---|---|---|---|---|
| val | earlier rule | 2.36 | 2.78 | 0.967 (0.965–0.968) | 0 of 3 |
| val | DP, budget 2.4 | 2.01 | 2.55 | 0.963 (0.961–0.965) | 0 of 2 |
| test | earlier rule | 2.16 | 2.56 | 0.965 (0.964–0.967) | 0 of 0 |
| test | DP, same k as the earlier rule | 2.16 | 2.65 | 0.965 (0.963–0.967) | 0 of 0 |
| test | DP, budget 2.4 | 2.01 | 2.52 | 0.964 (0.962–0.965) | 0 of 0 |

- **The saving is the count, not the positions.** CAMUS half cycles move 6.9 motion pixels in all (median), so the
  budget gives 99 of 100 loops 2 anchors. With the same number of anchors the DP positions are no better than the
  earlier rule (effort 2.79 vs 2.78 on validation, 2.65 vs 2.56 on test): CAMUS hearts move nearly evenly, so equal
  motion and equal change shares fall on almost the same frames.
- **More anchors buy accuracy, not less work.** Fixed k = 2 / 3 / 4 / 5 on test: effort 2.51 / 3.27 / 4.10 / 5.00, mean
  Dice 0.963 / 0.970 / 0.972 / 0.977. The effort measure rewards fewer anchors as long as no bad frame is missed.
- **Limits.** The test split has no bad frame under either rule, so "missed" cannot separate them there; the Dice of
  inner frames is against the in-between masks of undocumented origin (finding "The in-between reference masks").
  Full cycles and uneven clinical loops, where the DP should matter most, are not in CAMUS.
