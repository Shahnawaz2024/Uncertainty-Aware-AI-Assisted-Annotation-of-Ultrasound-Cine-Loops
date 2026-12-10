# EchoWave desktop ↔ API

| Screen | Role | API calls |
|---|---|---|
| Sign in | both | `POST /auth/login` |
| Datasets & tasks | Manager | `GET /datasets`, `GET /tasks`, `GET /users`; export: `POST /export-jobs`, `GET /export-jobs/{id}/file` |
| New task | Manager | `POST /datasets`, `POST /datasets/{id}/cine-loops`, `POST /tasks` (one Annotator) |
| Approvals | Manager | `GET /tasks`, `GET /cine-loops/{id}`, `GET .../frames`, `GET .../review-queue` |
| Completeness and approval | Manager | `GET .../completeness`, `GET .../versions`, `POST .../approval`, `POST .../returns`, `POST /export-jobs` |
| My tasks | Annotator | `GET /tasks`, `GET /cine-loops/{id}`, `GET .../returns` |
| Annotation workspace | Annotator | `POST .../open`, `GET .../anchor-proposal`, `PUT .../anchors`, `PUT .../frames/{n}/mask`, `POST .../propagation-jobs`, `GET /propagation-jobs/{id}` |
| Quality check & submit | Annotator | `GET .../frames`, `GET .../completeness`, `POST .../submissions` |
| Check flagged frames | Annotator (Manager read-only) | `GET .../review-queue`, `POST .../frames/{n}/decision` (accept, reject, or correct with the mask), `DELETE /propagation-jobs/{id}` |

All routes are under `/api`; `...` is `/cine-loops/{id}`. Errors are `{ code, message, details }` (LLD 11.1).
