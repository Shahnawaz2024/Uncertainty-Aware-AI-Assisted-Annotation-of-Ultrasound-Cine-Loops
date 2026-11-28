# EchoWave Frontend ↔ ASP.NET Core API

The frontend is intentionally separated from backend implementation details.

## UI → backend actions

| Frontend screen | Backend operation needed |
|---|---|
| Sign in | Authenticate user and return role/session token |
| Manager – Datasets & Tasks | Load datasets and task status |
| Create & Assign Task | Create task and assign annotator/reviewer |
| Annotator – My Tasks | Load assigned tasks and cine loops |
| Annotation Workspace | Load frames and save anchor annotations |
| Annotation Workspace | Start propagation and poll/run status |
| Quality Check & Submit | Load reliability scores and flagged frames |
| Quality Check & Submit | Submit immutable annotation set for review |
| Reviewer – My Reviews | Load submitted review queue |
| Review Flagged Frame | Load flagged annotation and provenance data |
| Review Flagged Frame | Save correction / accept / reject |
| Re-propagation | Start and monitor re-propagation |
| Completeness & Approval | Run completeness checks and approve loop |
| Export | Request approved dataset export |

## Important

The exact route names, request bodies and response models must come from the existing backend. The frontend should not invent database or AI logic.
