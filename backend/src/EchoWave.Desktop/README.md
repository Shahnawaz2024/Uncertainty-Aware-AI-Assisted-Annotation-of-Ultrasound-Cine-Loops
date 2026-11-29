# EchoWave desktop client

A WPF client on .NET 10 (Windows only) for the Manager, Annotator and Expert Reviewer, on top of the EchoWave API. The
solution also builds on macOS and Linux (`EnableWindowsTargeting`), but the app itself runs only on Windows.

## Run
Start PostgreSQL, the inference service and the API first (see the repository README), then from the repository root:

```powershell
dotnet run --project backend/src/EchoWave.Desktop
```

Sign in with a real API account, for example the seeded `manager`, `annotator` or `reviewer` and the password set in the
API's user secrets. `ECHOWAVE_API_URL` overrides the default `http://localhost:5278/api/`.

## What it covers
- Manager: datasets, upload and task creation, account list, export of approved loops, model evaluation page (reads
  `outputs/professor_report/evaluation_summary.json`), settings (read-only).
- Annotator: my tasks, anchors and keyframe suggestions, mask drawing, propagation, quality check, submission.
- Expert Reviewer: my reviews, queue with accept / correct / reject and re-propagate, return, completeness, approval.

## Not built yet
- Account creation, suspension, reactivation, role change and password reset (the API has them).
- Editing dataset thresholds (there is no API endpoint either).
- Audit history, frame revisions, and opening the masks of an earlier version.
- ROI boxes and the 60-second auto-save of drawings (LLD 11.2).
- Handling of HTTP timeouts outside task creation, and a stable Idempotency-Key when a request is retried.
- Automated tests.
- The `...Legacy` screens and `DemoData` in the source are leftovers of the first prototype.

`API_INTEGRATION.md` lists the API routes the client calls.
