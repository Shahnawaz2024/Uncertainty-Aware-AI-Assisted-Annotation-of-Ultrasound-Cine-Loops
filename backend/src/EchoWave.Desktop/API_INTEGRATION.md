# Desktop client and API

`ApiClient.cs` is the only place that calls the API. Routes are under `/api`; the repository README describes each one.

| Screen | Routes |
|---|---|
| Sign in | `POST auth/login` |
| Manager: datasets and tasks | `GET datasets`, `GET tasks`, `GET users`, `GET cine-loops/{id}`, `POST export-jobs`, `GET export-jobs/{id}/file` |
| Manager: new task | `POST datasets`, `POST datasets/{id}/cine-loops`, `POST tasks` |
| Manager: accounts | `GET users` |
| Manager: settings | `GET datasets`, `GET propagation-service/status` |
| Manager: model evaluation | none: reads `outputs/professor_report/evaluation_summary.json` |
| Annotator: tasks and workspace | `GET tasks`, `GET cine-loops/{id}`, `GET .../frames`, `GET .../frames/{n}/image`, `GET .../frames/{n}/mask`, `GET .../returns`, `POST .../open`, `GET .../anchor-proposal`, `PUT .../anchors`, `PUT .../frames/{n}/mask` |
| Annotator: propagation, quality check, submission | `POST .../propagation-jobs`, `GET propagation-jobs/{id}`, `GET .../completeness`, `POST .../submissions` |
| Reviewer: queue and frames | `GET .../review-queue`, `POST .../frames/{n}/decision`, `GET propagation-jobs/{id}`, `DELETE propagation-jobs/{id}` |
| Reviewer: approval and return | `GET .../completeness`, `GET .../versions`, `POST .../approval`, `POST .../returns` |

Propagation, submission, approval, export, return and frame decisions send an `Idempotency-Key` that is new on every call. The client
never invents routes, scores or masks: every value comes from the API.
